"""Build the embedded GLCore program with this player's exact Unity 6 binding layout.

Run explicitly with Python, UnityPy 1.25.3 and the game directory as argument.
No player files are changed. Only the layout and property declarations are reused;
the only executable shader code in the output comes from FloorInstance.glsl.
"""
import base64
import struct
import sys
from pathlib import Path

import UnityPy
import lz4.block


def ints(*values):
    return struct.pack("<" + "I" * len(values), *values)


game = Path(sys.argv[1])
root = Path(__file__).parent
resources = UnityPy.load(str(game / "ADanceOfFireAndIce_Data/resources.assets"))
source = next(o for o in resources.objects if o.path_id == 2924)
shader = source.read_typetree()
form = shader["m_ParsedForm"]
assert form["m_Name"] == "ADOFAI/FloorMesh" and source.assets_file.unity_version == "6000.3.25f1"
form["m_Name"] = "Hidden/Potato/FloorInstance"
render = form["m_SubShaders"][0]["m_Passes"][0]
render["m_State"]["gpuProgramID"] = 41372
program = render["progVertex"]
program["m_PlayerSubPrograms"][3] = program["m_PlayerSubPrograms"][3][:1]
program["m_ParameterBlobIndices"][3] = [0]
data = lz4.block.decompress(bytes(shader["compressedBlob"][:2975]), 17032)
assert struct.unpack_from("<4I", data) == (3, 40, 1056, 0)
layout = data[40:1096]

# Append the light texture and the record buffer to the final binding list. The integers
# follow the texture records here and "element_buffer" in Hidden/Physics2D/SDF_CircleGeometry.
def binding(name, *values):
    return ints(len(name)) + name + bytes(-len(name) % 4) + ints(*values)


first = ints(6) + binding(b"_MainTex", 0, 0, 0, 4)
assert layout.count(first) == 1 and layout.endswith(binding(b"$Globals", 1, 0, 0))
layout = layout.replace(first, ints(8) + first[4:])
layout += binding(b"_LightTex", 0, 5, 5, 4) + binding(b"_PotatoData", 2, 0, 1)
assert all(name in layout for name in (b"_UV2Offset", b"_IconTex", b"_PerlinTex", b"_TileTex", b"_CommentColor"))
code = (root / "FloorInstance.glsl").read_bytes()
code = code[code.index(b"#ifdef VERTEX"):]
gl = ints(202012090, 6, 0, 0, 0, 0, 0, len(code)) + code + bytes(-len(code) % 4) + ints(57, 0)
raw = ints(2, 28, len(layout), 0, 28 + len(layout), len(gl), 0) + layout + gl
blob = lz4.block.compress(raw, store_size=False)
shader.update(platforms=[15], offsets=[[0]], compressedLengths=[[len(blob)]],
              decompressedLengths=[[len(raw)]], compressedBlob=list(blob), stageCounts=[1],
              m_AssetGUID={f"data[{i}]": v for i, v in enumerate([2000641, 1209773, 41418, 402611])})

# Create a two-object bundle, stripping unrelated types, dependencies and all resource streams.
env = UnityPy.load(str(next((game / "Bundles").glob("*_unitybuiltinassets.bundle"))))
header = next(o for o in env.objects if o.type.name == "AssetBundle")
asset = next(o for o in env.objects if o.type.name == "Shader")
file = header.assets_file
bundle = file.parent
assert file.types[asset.type_id].old_type_hash == source.assets_file.types[source.type_id].old_type_hash
asset.path_id = 2
asset.save_typetree(shader)
meta = header.read_typetree()
ptr = dict(m_FileID=0, m_PathID=2)
meta.update(m_Name="potato.floorinstance", m_AssetBundleName="potato.floorinstance", m_PreloadTable=[ptr],
            m_Container=[("floorinstance", dict(preloadIndex=0, preloadSize=1, asset=ptr))])
header.save_typetree(meta)
file.objects = {1: header, 2: asset}
file.types = [file.types[header.type_id], file.types[asset.type_id]]
header.type_id, asset.type_id = 0, 1
file._enable_type_tree = False
file.externals = []
file.name = "CAB-6ad123c1bc9a482c97ccc83d002ac778"
bundle.files = {file.name: file}
encoded = base64.b64encode(bundle.save(packer="lz4")).decode()
(root / "FloorInstanceProgram.cs").write_text(
    "// Generated from FloorInstance.glsl by PackFloorInstance.py. Unity 6000.3.25f1 GLCore.\n"
    "namespace Potato;\n\ninternal static class FloorInstanceProgram\n{\n"
    f'    internal const string Bundle = "{encoded}";\n}}\n')
