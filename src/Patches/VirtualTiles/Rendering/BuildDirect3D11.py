"""Build the programs that only Direct3D 11 has, with Unity's own shader compiler.

Usage: python3 BuildDirect3D11.py /path/to/Editor/Unity
Needs an activated 6000.3 editor with Windows build support. A player of 6000.3.25f1 loads bundles of later patches, and
every program is tested before use. Only a temporary project is written, apart from Direct3D11Programs.cs beside this file.
"""
import base64
import re
import subprocess
import sys
import tempfile
from pathlib import Path

BUILD = """
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class Build
{
    public static void Run()
    {
        var names = new[] { NAMES };
        PlayerSettings.colorSpace = ColorSpace.Gamma;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D11 });
        Directory.CreateDirectory("Out");
        var bundle = new AssetBundleBuild { assetBundleName = "potato.new",
            assetNames = System.Array.ConvertAll(names, n => $"Assets/{n}.shader"),
            addressableNames = System.Array.ConvertAll(names, n => n.ToLowerInvariant()) };
        if (!BuildPipeline.BuildAssetBundles("Out", new[] { bundle }, BuildAssetBundleOptions.ChunkBasedCompression |
            BuildAssetBundleOptions.DisableWriteTypeTree | BuildAssetBundleOptions.StrictMode, BuildTarget.StandaloneWindows64))
            EditorApplication.Exit(1);
        foreach (string name in names)
            foreach (var message in ShaderUtil.GetShaderMessages(AssetDatabase.LoadAssetAtPath<Shader>($"Assets/{name}.shader")))
            {
                Debug.Log($"SHADER {name}:{message.line} {message.platform} {message.severity}: {message.message}");
                EditorApplication.Exit(1);
            }
    }
}
"""

root = Path(__file__).parent
rendering = root.parents[1] / "Rendering"
images = rendering / "DecorationBatch"
includes = [images / "DecoQuad.hlsl"]
shaders = {"MotionBlur": (rendering / "FilterRenderOpt/MotionBlur.shader").read_text()}
# One pass for each run of filters and each way to round. The shorter run of a longer one has to exist too.
join = (rendering / "FilterRenderOpt/FilterJoin.shader").read_text()
passes = []
for rounding in range(3):
    for run in "SG SN GN SGN PC HC BC BP BPC FS FG FN FSG FGN AC AP XG XN XGN XS XSG XSGN CC CW ACW APC CCW KW KWW BW BCW OC".split():
        colour = f"{run[0]}(uv)" if run[0] in "HBFAXO" else f"{run[0]}(TEX(uv), _Steps[0], uv)"
        for step, name in enumerate(run[1:], 0 if run[0] in "HBFAXO" else 1):
            colour = f"{name}(Store{rounding}({colour}), _Steps[{step}], uv)"
        passes.append(f"""        Pass {{
            Name "{run}{rounding}"
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 4.0
            float4 frag(v2f_img i) : SV_Target {{ float2 uv = i.uv; return {colour}; }}
            ENDHLSL
        }}""")
shaders["FilterJoin"] = join.replace("PASSES\n", "\n".join(passes) + "\n")
assert shaders["FilterJoin"] != join
# DecoLegacy for draws with few images, without and with the lookup of empty parts.
legacy = (images / "DecoLegacy.shader").read_text()
for cells, name in enumerate(("DecoPlain", "DecoCells")):
    for textures in (1, 2, 4, 8):
        source = legacy.replace("Hidden/Potato/DecoLegacy", f"Hidden/Potato/{name}{textures}")
        changed = source.replace("#define BLEND 0\n", f"#define BLEND 0\n#define TEXTURES {textures}\n#define CELLS {cells}\n")
        assert source != legacy and changed != source
        shaders[f"{name}{textures}"] = changed
# Hardware linear blend shaders without GrabPass, and GrabPass blend shaders with empty-cell discard.
for name, blend_op, textures, cells, extra in (
    ("DecoHwAdd1", "Blend One One, One OneMinusSrcAlpha", 1, 0, ""),
    ("DecoHwAdd8", "Blend One One, One OneMinusSrcAlpha", 8, 0, ""),
    ("DecoHwAddCells1", "Blend One One, One OneMinusSrcAlpha", 1, 1, ""),
    ("DecoHwAddCells8", "Blend One One, One OneMinusSrcAlpha", 8, 1, ""),
    ("DecoHwScreen8", "Blend One OneMinusSrcColor, One OneMinusSrcAlpha", 8, 0, ""),
    ("DecoHwScreenCells8", "Blend One OneMinusSrcColor, One OneMinusSrcAlpha", 8, 1, ""),
    ("DecoHwMul8", "Blend DstColor Zero, One OneMinusSrcAlpha", 8, 0, "#define HWMUL 1\n"),
    ("DecoHwMulCells8", "Blend DstColor Zero, One OneMinusSrcAlpha", 8, 1, "#define HWMUL 1\n"),
):
    source = legacy.replace("Hidden/Potato/DecoLegacy", f"Hidden/Potato/{name}").replace("Blend One OneMinusSrcAlpha", blend_op)
    changed = source.replace("#define BLEND 0\n", f"#define BLEND 0\n#define TEXTURES {textures}\n#define CELLS {cells}\n#define POINTS 1\n{extra}")
    assert source != legacy and changed != source
    shaders[name] = changed
for mode in range(1, 7):
    name = f"DecoBlendCells{mode}"
    source = legacy.replace("Hidden/Potato/DecoLegacy", f"Hidden/Potato/{name}")
    changed = source.replace("#define BLEND 0\n", f"#define BLEND {mode}\n#define TEXTURES 8\n#define CELLS 1\n#define POINTS 1\n")
    assert source != legacy and changed != source
    shaders[name] = changed
with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
    project = Path(folder)
    for name in ("Assets/Editor", "Packages"):
        (project / name).mkdir(parents=True)
    (project / "Packages/manifest.json").write_text('{"dependencies":{"com.unity.modules.assetbundle":"1.0.0"}}')
    (project / "Assets/Editor/Build.cs").write_text(BUILD.replace("NAMES", ", ".join(f'"{name}"' for name in shaders)))
    for include in includes:
        (project / "Assets" / include.name).write_text(include.read_text())
    for name, source in shaders.items():
        (project / f"Assets/{name}.shader").write_text(source)
    log = project / "build.log"
    done = subprocess.run([sys.argv[1], "-batchmode", "-nographics", "-quit", "-projectPath", project,
                           "-executeMethod", "Build.Run", "-logFile", log])
    if done.returncode:
        raise SystemExit(log.read_text(errors="replace")[-20000:])
    bundle = (project / "Out/potato.new").read_bytes()
version = re.search(rb"6000\.3\.\d+f\d+", bundle[:64])[0].decode()
(root / "Direct3D11Programs.cs").write_text(
    f"// Generated from the .shader files by BuildDirect3D11.py. Unity {version}.\n"
    "namespace Potato;\n\ninternal static class Direct3D11Programs\n{\n"
    f'    internal const string Bundle = "{base64.b64encode(bundle).decode()}";\n}}\n')
