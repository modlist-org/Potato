"""Build the embedded GLCore filter fusion programs for Unity 6000.3.25f1.

Run explicitly with Python, UnityPy 1.25.3 and the game directory as argument.
No player files are changed. The stock sepia shader supplies only render state, tags and
property declarations. All executable shader code comes from FilterFuse.glsl.
"""
import base64
import copy
import struct
import sys
from pathlib import Path

import UnityPy
import lz4.block


def ints(*values):
    return struct.pack("<" + "I" * len(values), *values)


def text(value):
    value = value.encode()
    return ints(len(value)) + value + bytes(-len(value) % 4)


MAGIC = 202012090


def layout(uniforms, size, textures=("_MainTex",)):
    """uniforms: (name, rows, columns, offset[, array length])."""
    data = ints(MAGIC, 2, 0, 0, 0, 0) + text("$Globals") + ints(size, len(uniforms))
    for name, rows, columns, offset, *length in uniforms:
        data += text(name) + ints(0, rows, columns, rows == 4, *(length or [0]), offset)
    data += ints(0, len(textures) + 1)
    for unit, name in enumerate(textures):
        data += text(name) + ints(0, unit, unit, 4)
    return data + text("$Globals") + ints(1, 0, 0)


game = Path(sys.argv[1])
root = Path(__file__).parent
code = (root / "FilterFuse.glsl").read_text()
code = code[code.index("#ifdef VERTEX"):]
matrices = [("unity_ObjectToWorld", 4, 4, 0), ("unity_MatrixVP", 4, 4, 64)]

source = next(o for o in UnityPy.load(str(game / "ADanceOfFireAndIce_Data/resources.assets")).objects if o.path_id == 2591)
donor = source.read_typetree()
assert donor["m_ParsedForm"]["m_Name"] == "CameraFilterPackLegacy/Color_Sepia"
assert source.assets_file.unity_version == "6000.3.25f1"
slot = donor["platforms"].index(15)
start = donor["offsets"][slot][0]
data = lz4.block.decompress(bytes(donor["compressedBlob"][start:start + donor["compressedLengths"][slot][0]]),
                            donor["decompressedLengths"][slot][0])
offset, length, _ = struct.unpack_from("<3I", data, 4)
# The writer must reproduce Unity's own serialization.
assert data[offset:offset + length] == layout([("_Intensity", 1, 1, 0), matrices[1]], 4)
shaders = []
for first in range(4):
    shader = copy.deepcopy(donor)
    form = shader["m_ParsedForm"]
    form["m_FallbackName"] = ""
    form["m_Name"] = f"Hidden/Potato/FilterFuse{first}"
    render = form["m_SubShaders"][0]["m_Passes"][0]
    render["m_State"]["gpuProgramID"] = 45501 + first
    vertex = render["progVertex"]
    vertex["m_PlayerSubPrograms"][3] = vertex["m_PlayerSubPrograms"][3][:1]
    vertex["m_PlayerSubPrograms"][3][0].update(m_BlobIndex=1, m_KeywordIndices=[])
    vertex["m_ParameterBlobIndices"][3] = [0]
    body = code.replace("#define HEAD 0", f"#define HEAD {first}").encode()
    gl = ints(MAGIC, 6, 0, 0, 0, 0, 0, len(body)) + body + bytes(-len(body) % 4) + ints(17, 0)
    # The compiler removes uniforms that a program does not read, so declare only what it does.
    uniforms = ([("_Head", 1, 4, 0, 2)] if first else []) + [("_Steps", 1, 4, 32, 8), ("_Count", 1, 1, 160)]
    uniforms += [(name, rows, columns, offset + 176) for name, rows, columns, offset in matrices]
    head = layout(uniforms, 304, ("_MainTex", "_MediumBloom", "_LargeBloom") if first == 3 else ("_MainTex",))
    raw = ints(2, 28, len(head), 0, 28 + len(head), len(gl), 0) + head + gl
    blob = lz4.block.compress(raw, store_size=False)
    shader.update(platforms=[15], offsets=[[0]], compressedLengths=[[len(blob)]],
                  decompressedLengths=[[len(raw)]], compressedBlob=list(blob), stageCounts=[1],
                  m_Dependencies=[], m_NonModifiableTextures=[],
                  m_AssetGUID={f"data[{i}]": v for i, v in enumerate([3000651 + first, 1209773, 41417, 402611])})
    shaders.append((f"filterfuse{first}", shader))

# Create a small bundle, stripping unrelated types, dependencies and resource streams.
env = UnityPy.load(str(next((game / "Bundles").glob("*_unitybuiltinassets.bundle"))))
header = next(o for o in env.objects if o.type.name == "AssetBundle")
asset = next(o for o in env.objects if o.type.name == "Shader")
file = header.assets_file
bundle = file.parent
assert file.types[asset.type_id].old_type_hash == source.assets_file.types[source.type_id].old_type_hash
objects = {1: header}
container = []
for path, (output, shader) in enumerate(shaders, 2):
    item = copy.copy(asset)
    item.path_id = path
    item.save_typetree(shader)
    objects[path] = item
    ptr = dict(m_FileID=0, m_PathID=path)
    container.append((output, dict(preloadIndex=path - 2, preloadSize=1, asset=ptr)))
meta = header.read_typetree()
meta.update(m_Name="potato.filterfuse", m_AssetBundleName="potato.filterfuse",
            m_PreloadTable=[c[1]["asset"] for c in container], m_Container=container)
header.save_typetree(meta)
file.objects = objects
file.types = [file.types[header.type_id], file.types[asset.type_id]]
header.type_id = 0
for path in range(2, len(shaders) + 2):
    objects[path].type_id = 1
file._enable_type_tree = False
file.externals = []
file.name = "CAB-6ad123c1bc9a482c97ccc83d50fe0c05"
bundle.files = {file.name: file}
encoded = base64.b64encode(bundle.save(packer="lz4")).decode()
(root / "FilterFuseProgram.cs").write_text(
    "// Generated from FilterFuse.glsl by PackFilterFuse.py. Unity 6000.3.25f1 GLCore.\n"
    "namespace Potato;\n\ninternal static class FilterFuseProgram\n{\n"
    f'    internal const string Bundle = "{encoded}";\n}}\n')
