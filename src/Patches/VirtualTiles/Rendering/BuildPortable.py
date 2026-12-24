"""Build the embedded Direct3D 11, Vulkan and Metal programs with Unity's own shader compiler.

Usage: python3 BuildPortable.py /path/to/6000.3.25f1/Editor/Unity
Needs that exact editor, activated, with Windows and Mac Mono build support. It works on every editor host.
Only a temporary project is written, apart from PortablePrograms.cs beside this file.
"""
import base64
import re
import subprocess
import sys
import tempfile
from pathlib import Path

VERSION = "6000.3.25f1"
BUILD = """
using System.IO;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

public static class Build
{
    public static void Run()
    {
        var names = new[] { "FloorInstance", "FloorChunk", "DecoLegacy", "DecoModern", "DecoBlend1", "DecoBlend2",
            "DecoBlend3", "DecoBlend4", "DecoBlend5", "DecoBlend6", "DecoOpaque", "FilterFuse0", "FilterFuse1", "FilterFuse2", "FilterFuse3" };
        PlayerSettings.colorSpace = ColorSpace.Gamma;
        foreach (var (target, api, name) in new[] {
            (BuildTarget.StandaloneWindows64, GraphicsDeviceType.Direct3D11, "d3d11"),
            (BuildTarget.StandaloneOSX, GraphicsDeviceType.Metal, "metal"),
            // Players accept a bundle of any desktop system, so this one also serves Linux.
            (BuildTarget.StandaloneWindows64, GraphicsDeviceType.Vulkan, "vulkan") })
        {
            PlayerSettings.SetUseDefaultGraphicsAPIs(target, false);
            PlayerSettings.SetGraphicsAPIs(target, new[] { api });
            Directory.CreateDirectory("Out");
            var bundle = new AssetBundleBuild { assetBundleName = "potato." + name,
                assetNames = System.Array.ConvertAll(names, n => $"Assets/{n}.shader"),
                addressableNames = System.Array.ConvertAll(names, n => n.ToLowerInvariant()) };
            if (!BuildPipeline.BuildAssetBundles("Out", new[] { bundle }, BuildAssetBundleOptions.ChunkBasedCompression |
                BuildAssetBundleOptions.DisableWriteTypeTree | BuildAssetBundleOptions.StrictMode, target)) EditorApplication.Exit(1);
        }
        foreach (string name in names)
            foreach (var message in ShaderUtil.GetShaderMessages(AssetDatabase.LoadAssetAtPath<Shader>($"Assets/{name}.shader")))
            {
                Debug.Log($"SHADER {name}:{message.line} {message.platform} {message.severity}: {message.message}");
                EditorApplication.Exit(1);
            }
    }
}
"""

FILTER = r"""
// Direct3D 11, Vulkan and Metal port of FilterFuse.glsl. Keep the two in step.
// Expressions follow the game's own programs without `precise`, so that a driver joins multiplications the same way in both.
Shader "Hidden/Potato/FilterFuse0" {
    Properties {
        _MainTex ("Base (RGB)", 2D) = "white" {}
        _MediumBloom ("-", 2D) = "black" {}
        _LargeBloom ("-", 2D) = "black" {}
    }
    SubShader {
        Pass {
            ZTest Always
            HLSLPROGRAM
#pragma vertex vert_img
#pragma fragment frag
#pragma target 4.5
#pragma only_renderers d3d11 metal
#pragma disable_fastmath
#define HEAD 0
#include "UnityCG.cginc"
#ifdef SHADER_API_VULKAN
// Here `precise` also forbids the driver to join multiplications, in every step before it. The game's programs allow that.
#define precise
// Always 1. The compiler cannot know that, so it keeps the roundings that `precise` protects elsewhere.
#define ONE max(_Round, 1.0)
#else
#define ONE 1.0
#endif
#ifdef SHADER_API_METAL
// The game's Metal programs join these, and disable_fastmath keeps them apart here unless the source asks.
// Metal compiles the game's programs with fast math, which also reorders them. The Metal branches below spell out that order.
#define MAD(a, b, c) mad(a, b, c)
#else
#define MAD(a, b, c) ((a) * (b) + (c))
#endif
float4 _Head[2];
// Operation, then its value and time.
float4 _Steps[8];
float _Count, _Round;
Texture2D _MainTex;
SamplerState sampler_MainTex;
#define TEX(uv) _MainTex.Sample(sampler_MainTex, uv)

#if HEAD == 1
float4 Head(float2 uv) {
    float time = _Head[0].x;
    float3 w = uv.yyx * float3(21.0, 29.0, 16.0);
    // The compiler would otherwise join the offsets of the two reads, unlike in the game's program.
#ifdef SHADER_API_VULKAN
    // Changes nothing, but leaves only one multiplication that the driver can join to the sum.
    w.xy = max(w.xy, 0.0);
#endif
    float3 p = sin(float3(mad(uv.y, 31.0, mad(time, 0.33, 0.3)), mad(time, float2(0.3, 0.7), w.xy)));
#ifdef SHADER_API_METAL
    float b = p.y * (p.z * p.x);
#else
    float b = p.x * (p.z * p.y);
#endif
    precise float3 k = uv.xyy + 0.001;
    precise float2 q = float2(mad(b, 0.0017, 0.025) * 0.75, -0.015) + k.xy;
#if defined(SHADER_API_VULKAN) || defined(SHADER_API_METAL)
    // The game's Vulkan and Metal programs add in another order.
    q = float2(mad(mad(b, 0.0017, 0.025), 0.75, uv.x), uv.y + 0.001 * ONE) + float2(0.001, -0.015);
#endif
    precise float x = mad(b, 0.0017, uv.x) + 0.001;
    float3 c = TEX(float2(x, k.z)).xyz + 0.05;
    c = MAD(TEX(q).xyz, float3(0.08, 0.05, 0.08), c);
#ifdef SHADER_API_METAL
    c = clamp(mad(c, 0.6, c * c * 0.4), 0.0, 1.0);
    float v = 16.0 * ((uv.x * (uv.y * (1.0 - uv.x))) * (1.0 - uv.y));
    float l = mad(sin(mad(uv.y * _Head[1].y, 1.5, 3.5 * time)), 0.35, 0.35);
    float f = mad(sin(110.0 * time), 0.01, 1.0);
    f = mad(min(floor(sin(mad(uv.y, 6.0, time * 2.6)) + 1.95), 1.1), 0.25, f);
    c = c * (float3(3.66, 2.94, 2.66) * (mad(pow(l, 1.7), 0.7, 0.4) * (pow(v, 0.3) * f)));
#else
    c = clamp(c * 0.6 + 0.4 * c * c, 0.0, 1.0);
    float v = w.z * uv.y * (1.0 - uv.x) * (1.0 - uv.y);
    c *= pow(v, 0.3);
    c *= float3(3.66, 2.94, 2.66);
    float l = 0.35 + 0.35 * sin(3.5 * time + uv.y * _Head[1].y * 1.5);
    c = c * (0.4 + 0.7 * pow(l, 1.7));
    float f = 1.0 + 0.01 * sin(110.0 * time);
    f += min(floor(sin(6.0 * uv.y + time * 2.6) + 1.95), 1.1) * 0.25;
    c *= f;
#endif
    if (uv.x < 0.0 || uv.x > 1.0) c = 0.0;
    if (uv.y < 0.0 || uv.y > 1.0) c = 0.0;
    return float4(c, 1.0);
}
#elif HEAD == 2
float4 Head(float2 uv) {
    float value = _Head[0].y;
    float4 d = float2(_Head[0].z / _Head[1].x, 0.0).xyyx;
    float4 p = d + uv.xyxy, n = -d + uv.xyxy;
    float4 r = TEX(p.xy), t = TEX(p.zw), l = TEX(n.xy), b = TEX(n.zw), c = TEX(uv);
#ifdef SHADER_API_METAL
    float4 sum = (c + (b + (l + (r + t)))) * (value * 1.80000007);
#else
    float4 sum = t + (b + (r + (l + c)));
    sum = ((value * 9.0) * sum) * 0.200000003;
#endif
    float4 x = MAD(MAD(value, 9.0, 1.0), c, -sum);
    float4 low = min(t, min(b, min(r, min(l, c))));
    float4 high = max(t, max(b, max(r, max(l, c))));
    return min(high, max(x, low));
}
#elif HEAD == 3
Texture2D _MediumBloom, _LargeBloom;
SamplerState sampler_MediumBloom, sampler_LargeBloom;
float4 Head(float2 uv) {
#ifdef SHADER_API_METAL
    float4 a = _LargeBloom.Sample(sampler_LargeBloom, uv) * (_Head[1] * _Head[0].y);
#else
    float4 a = _LargeBloom.Sample(sampler_LargeBloom, uv) * _Head[1] * _Head[0].y;
#endif
    float4 b = _MediumBloom.Sample(sampler_MediumBloom, uv) * _Head[1];
    a = MAD(b, _Head[0].x, a);
    b = TEX(uv);
    if (_Head[0].z == 0.0) return a + b;
    float4 c = a + b;
    return max(MAD(-b, a, c), b);
}
#endif

// The colour a later pass samples after v was written to an 8-bit target: the float nearest to r / 255.
// Both subtractions of e are exact with or without a joined multiplication.
float4 Store(float4 v) {
    // GPUs convert to 8 bits differently. NVIDIA keeps only 12 bits first. FilterFusion picks the one that passes its test.
    precise float4 r = _Round != 0.0 ? ceil(floor(saturate(v) * 4096.0) * (255.0 / 4096.0) - 0.5) : floor(saturate(v) * 255.0 + 0.5);
#ifdef SHADER_API_METAL
    // Apple GPUs round exactly, but the sum above can reach the next integer from just below the half.
    if (_Round == 0.0) r -= mad(saturate(v), 255.0, 0.5 - r) < 0.0 ? 1.0 : 0.0;
#endif
    precise float4 z = r * 0.00392156862745098;
#ifdef SHADER_API_VULKAN
    z = max(z, _Round - 1.0);
#endif
    precise float4 e = (r - z * (256.0 * ONE)) + z;
    precise float4 y = z + e * (0.00392156862745098 * ONE);
    return y;
}

float4 Step(float4 a, float4 s, float2 uv) {
    int op = int(s.x);
    float4 r = a;
    if (op <= 2) {
        float3 d = -a.xyz + dot(a.xyz, float3(0.222000003, 0.707000017, 0.0710000023));
        r.xyz = MAD(s.y, d, a.xyz);
        if (op == 1) r.xyz = MAD(s.y, float3(0.437000006, 0.171000004, 0.0780000016), r.xyz);
        r.w = 1.0;
    } else if (op == 3) {
        r = float4(MAD(s.y, a.xyz + -0.5, 0.5), 1.0);
    } else if (op == 4) {
        float2 k = uv + 4.0;
#ifdef SHADER_API_METAL
        float3 x = ((s.z * k.x) * k.y) * float3(10.0, 0.769230783, 0.08130081);
#else
        float3 x = ((k.y * k.x) * s.z) * float3(10.0, 0.769230783, 0.08130081);
#endif
#ifdef SHADER_API_VULKAN
        x = max(x, _Round - 1.0);
#endif
        float2 z = MAD(-floor(x.yz), float2(13.0, 123.0), x.xx);
        z = z + 1.0;
        float g = z.y * z.x;
#ifdef SHADER_API_VULKAN
        g = max(g, -1e30 * ONE);
#endif
        g = MAD(-floor(g * 100.0), 0.00999999978, g);
        r = MAD(g + -0.00499999989, s.y, a);
    } else if (op == 5) {
        // One direction of the blur at size 0: five reads of the same pixel.
        float3 x = a.xyz + a.xyz;
        x = a.xyz + x * ONE;
        x = a.xyz + x * ONE;
        x = a.xyz + x * ONE;
        r = float4(x * 0.200000003, 1.0);
    }
    return r;
}

float4 frag(v2f_img i) : SV_Target0 {
#if HEAD
    float4 c = Head(i.uv);
#else
    float4 c = TEX(i.uv);
#endif
    int count = int(_Count);
    [loop] for (int j = 0; j < count; j++) {
        // The last colour goes to the real target, which rounds it as before.
        if (HEAD != 0 || j != 0) c = Store(c);
        c = Step(c, _Steps[j], i.uv);
    }
    return c;
}
            ENDHLSL
        }
    }
}
""".lstrip()


def portable(text):
    """Add Vulkan to a shared source, which names only Direct3D 11 and Metal."""
    text = text.replace("#pragma only_renderers d3d11 metal\n", "#pragma only_renderers d3d11 metal vulkan\n")
    # Unity gives only the first name of a declaration full precision on Vulkan.
    return re.sub(r"^( *)Texture2D ([^;]+);", lambda m: "\n".join(f"{m[1]}Texture2D {name};" for name in m[2].split(", ")), text, flags=re.M)


def variant(source, name, define, value):
    """The same shader under another name, with one define changed."""
    old = source.split('"Hidden/Potato/', 1)[1].split('"', 1)[0]
    assert source.count(f"#define {define} 0\n") == 1
    return source.replace(f"Hidden/Potato/{old}", f"Hidden/Potato/{name}").replace(f"#define {define} 0\n", f"#define {define} {value}\n")


unity = Path(sys.argv[1])
root = Path(__file__).parent
deco = root.parents[1] / "Rendering/DecorationBatch"
with tempfile.TemporaryDirectory() as folder:
    project = Path(folder)
    for name in ("Assets/Editor", "Packages", "ProjectSettings"):
        (project / name).mkdir(parents=True)
    (project / "ProjectSettings/ProjectVersion.txt").write_text(f"m_EditorVersion: {VERSION}\n")
    (project / "Packages/manifest.json").write_text('{"dependencies":{"com.unity.modules.assetbundle":"1.0.0"}}')
    (project / "Assets/Editor/Build.cs").write_text(BUILD)
    for source in (root / "FloorInstance.shader", root / "FloorChunk.shader", deco / "DecoLegacy.shader",
                   deco / "DecoModern.shader", deco / "DecoOpaque.shader", deco / "DecoQuad.hlsl"):
        (project / "Assets" / source.name).write_text(portable(source.read_text()))
    legacy = (deco / "DecoLegacy.shader").read_text()
    variants = {f"DecoBlend{i}": (legacy, "BLEND", i) for i in range(1, 7)}
    variants.update({f"FilterFuse{i}": (FILTER, "HEAD", i) for i in range(4)})
    for name, (source, define, value) in variants.items():
        (project / f"Assets/{name}.shader").write_text(portable(variant(source, name, define, value)))
    log = project / "build.log"
    done = subprocess.run([unity, "-batchmode", "-nographics", "-quit", "-projectPath", project,
                           "-executeMethod", "Build.Run", "-logFile", log])
    if done.returncode:
        raise SystemExit(log.read_text(errors="replace")[-20000:])
    bundles = {name: (project / "Out" / f"potato.{name}").read_bytes() for name in ("d3d11", "vulkan", "metal")}
assert all(VERSION.encode() in data[:64] for data in bundles.values())
(root / "PortablePrograms.cs").write_text(
    f"// Generated from the .shader files by BuildPortable.py. Unity {VERSION}.\n"
    "namespace Potato;\n\ninternal static class PortablePrograms\n{\n"
    + "".join(f'    internal const string {field} = "{base64.b64encode(bundles[name]).decode()}";\n'
              for field, name in (("Direct3D11", "d3d11"), ("Vulkan", "vulkan"), ("Metal", "metal"))) + "}\n")
