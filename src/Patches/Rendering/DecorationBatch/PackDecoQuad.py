"""Build the embedded GLCore decoration programs for Unity 6000.3.25f1.

Run explicitly with Python, UnityPy 1.25.3 and the game directory as argument.
No player files are changed. The stock shaders supply only render state, tags and
property declarations. All executable shader code comes from DecoQuad.glsl.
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


def layout(uniforms, size, buffers=(), textures=("_MainTex",)):
    """uniforms: (name, rows, columns, offset[, array length]). Textures and buffers use consecutive bindings."""
    data = ints(MAGIC, 2, 0, 0, 0, 0) + text("$Globals") + ints(size, len(uniforms))
    for name, rows, columns, offset, *length in uniforms:
        data += text(name) + ints(0, rows, columns, rows == 4, *(length or [0]), offset)
    data += ints(0, len(textures) + 1 + len(buffers))
    for unit, name in enumerate(textures):
        data += text(name) + ints(0, unit, unit, 4)
    data += text("$Globals") + ints(1, 0, 0)
    for binding, name in enumerate(buffers):
        data += text(name) + ints(2, binding, 1)
    return data


game = Path(sys.argv[1])
root = Path(__file__).parent
code = (root / "DecoQuad.glsl").read_text()
code = code[code.index("#ifdef VERTEX"):]
matrices = [("unity_ObjectToWorld", 4, 4, 0), ("unity_MatrixVP", 4, 4, 64)]
uniforms = matrices + [("_Params", 1, 4, 128, 8), ("_Depth", 1, 1, 256)]
slots = [("_Slots", 1, 4, 272, 8)]
textures = ["_MainTex"] + [f"_Tex{i}" for i in range(1, 8)]

# (file, path ID, donor name, output name, GPU program ID)
variants = [
    ("sharedassets4.assets", 23, "Sprites/Tile", "decolegacy", 45451),
    ("resources.assets", 2899, "Hidden/BlendModes/VisualDeco/Grab", "decomodern", 45452),
] + [("resources.assets", 2815, "Hidden/BlendModes/SpritesDefault/Grab", f"decoblend{i}", 45452 + i) for i in range(1, 7)] + [
    ("sharedassets4.assets", 23, "Sprites/Tile", "decoopaque", 45459)]
shaders = []
for index, (name, path, donor, output, program) in enumerate(variants):
    scan = output == "decoopaque"
    modern, blend = index == 1, 0 if scan else max(0, index - 1)
    source = next(o for o in UnityPy.load(str(game / "ADanceOfFireAndIce_Data" / name)).objects
                  if o.path_id == path and o.type.name == "Shader")
    shader = source.read_typetree()
    form = shader["m_ParsedForm"]
    assert form["m_Name"] == donor and source.assets_file.unity_version == "6000.3.25f1"
    slot = shader["platforms"].index(15)
    start = shader["offsets"][slot][0]
    data = lz4.block.decompress(bytes(shader["compressedBlob"][start:start + shader["compressedLengths"][slot][0]]),
                                shader["decompressedLengths"][slot][0])
    if index == 0:
        # The writer must reproduce Unity's own serialization before it adds a buffer.
        offset, length, _ = struct.unpack_from("<3I", data, 4)
        assert data[offset:offset + length] == layout(
            [("_Color", 1, 4, 128), ("RepeatX", 1, 1, 144), ("RepeatY", 1, 1, 148)] + matrices, 152)
    # Undeclared texture properties have no default for a draw that binds fewer than 8.
    props = form["m_PropInfo"]["m_Props"]
    main = next(p for p in props if p["m_Name"] == "_MainTex")
    props += [dict(copy.deepcopy(main), m_Name=name, m_Description=name, m_Attributes=[]) for name in textures[1:] + ["_Cells"]]
    if not modern:
        # Sprite mask tests as Unity sets them on a SpriteRenderer. 8 is Always, so the default draws unmasked.
        compare = copy.deepcopy(next(p for p in props if p["m_Name"] == "_Color"))
        compare.update(m_Name="_StencilComp", m_Description="_StencilComp", m_Type=2, m_Attributes=[],
                       **{f"m_DefValue[{i}]": 8.0 if i == 0 else 0.0 for i in range(4)})
        props.append(compare)
    form["m_FallbackName"] = ""
    form["m_Name"] = "Hidden/Potato/" + ("DecoOpaque" if scan else "DecoModern" if modern else f"DecoBlend{blend}" if blend else "DecoLegacy")
    # The unblended donor variant never samples its GrabPass. DecoBatch grabs once for a whole depth.
    passes = form["m_SubShaders"][0]["m_Passes"] = form["m_SubShaders"][0]["m_Passes"][-1:]
    state = passes[0]["m_State"]
    state["gpuProgramID"] = program
    if not modern:
        for side in ("stencilOp", "stencilOpFront", "stencilOpBack"):
            state[side]["comp"]["name"] = "_StencilComp"
        state["stencilRef"]["val"], state["stencilReadMask"]["val"], state["stencilWriteMask"]["val"] = 1.0, 127.0, 0.0
    vertex = passes[0]["progVertex"]
    vertex["m_PlayerSubPrograms"][3] = vertex["m_PlayerSubPrograms"][3][:1]
    vertex["m_PlayerSubPrograms"][3][0].update(m_BlobIndex=1, m_KeywordIndices=[])
    vertex["m_ParameterBlobIndices"][3] = [0]
    body = code.replace("#define MODERN 0", f"#define MODERN {int(modern)}")
    body = body.replace("#define BLEND 0", f"#define BLEND {blend}").replace("#define SCAN 0", f"#define SCAN {int(scan)}").encode()
    gl = ints(MAGIC, 6, 0, 0, 0, 0, 0, len(body)) + body + bytes(-len(body) % 4) + ints(17, 0)
    head = layout([], 0) if scan else layout(uniforms + slots * (not blend), 260 if blend else 400, ["_PotatoData"], textures + ["_GrabTexture" if blend else "_Cells"])
    raw = ints(2, 28, len(head), 0, 28 + len(head), len(gl), 0) + head + gl
    blob = lz4.block.compress(raw, store_size=False)
    shader.update(platforms=[15], offsets=[[0]], compressedLengths=[[len(blob)]],
                  decompressedLengths=[[len(raw)]], compressedBlob=list(blob), stageCounts=[1],
                  m_Dependencies=[], m_NonModifiableTextures=[],
                  m_AssetGUID={f"data[{i}]": v for i, v in enumerate([3000641 + index, 1209773, 41417, 402611])})
    shaders.append((output, source, shader))

# Create a small bundle, stripping unrelated types, dependencies and resource streams.
env = UnityPy.load(str(next((game / "Bundles").glob("*_unitybuiltinassets.bundle"))))
header = next(o for o in env.objects if o.type.name == "AssetBundle")
asset = next(o for o in env.objects if o.type.name == "Shader")
file = header.assets_file
bundle = file.parent
objects = {1: header}
container = []
for path, (output, source, shader) in enumerate(shaders, 2):
    assert file.types[asset.type_id].old_type_hash == source.assets_file.types[source.type_id].old_type_hash
    item = copy.copy(asset)
    item.path_id = path
    item.save_typetree(shader)
    objects[path] = item
    ptr = dict(m_FileID=0, m_PathID=path)
    container.append((output, dict(preloadIndex=path - 2, preloadSize=1, asset=ptr)))
meta = header.read_typetree()
meta.update(m_Name="potato.decoquad", m_AssetBundleName="potato.decoquad",
            m_PreloadTable=[c[1]["asset"] for c in container], m_Container=container)
header.save_typetree(meta)
file.objects = objects
file.types = [file.types[header.type_id], file.types[asset.type_id]]
header.type_id = 0
for path in range(2, len(shaders) + 2):
    objects[path].type_id = 1
file._enable_type_tree = False
file.externals = []
file.name = "CAB-6ad123c1bc9a482c97ccc83d45de0c04"
bundle.files = {file.name: file}
encoded = base64.b64encode(bundle.save(packer="lz4")).decode()
(root / "DecoQuadProgram.cs").write_text(
    "// Generated from DecoQuad.glsl by PackDecoQuad.py. Unity 6000.3.25f1 GLCore.\n"
    "namespace Potato;\n\ninternal static class DecoQuadProgram\n{\n"
    f'    internal const string Bundle = "{encoded}";\n}}\n')
