// Unity GLCore ports of Sprites/Tile (MODERN 0), the unblended variant of
// Hidden/BlendModes/VisualDeco/Grab (MODERN 1) and Hidden/BlendModes/SpritesDefault/Grab (BLEND 1-6). Expression order matches the donors.
// in_POSITION0 is (slot * 4 + corner, first opacity vector, first texture index vector).
// Its w is the depth of the page, for DecoOcclusion.cs. It never holds a position. A draw binds up to 8 textures and each quad selects one.
#ifdef VERTEX
#version 150
#extension GL_ARB_explicit_attrib_location : require
#extension GL_ARB_shader_storage_buffer_object : require
#extension GL_ARB_shading_language_420pack : enable
#define MODERN 0
#define BLEND 0
#define SCAN 0
#if SCAN
in vec4 in_POSITION0;
void main() { gl_Position = vec4(in_POSITION0.xy, 0.0, 1.0); }
#else
uniform vec4 hlslcc_mtx4x4unity_ObjectToWorld[4];
uniform vec4 hlslcc_mtx4x4unity_MatrixVP[4];
// Per texture: tiling in xy, and the texture size in zw when it is point sampled.
uniform vec4 _Params[8];
// Not zero while occluders are in the depth buffer.
uniform float _Depth;
#if !BLEND
// Per texture: its column in _Cells, from 1. 0 when the empty parts are not known.
uniform vec4 _Slots[8];
flat out int cells;
#endif
layout(std430, binding = 0) readonly buffer _PotatoData { vec4 _PotatoData_buf[]; };
in vec4 in_POSITION0;
in vec4 in_TEXCOORD0;
out vec2 vs_TEXCOORD0;
flat out int image;
flat out vec4 params;
#if MODERN
flat out vec4 tint;
flat out float opacity;
#else
out vec4 vs_COLOR0;
#endif
#if BLEND
out vec4 vs_TEXCOORD1;
#endif
void main() {
    int vertex = int(in_POSITION0.x), slot = vertex >> 2, corner = vertex & 3, first = slot * 4;
    image = int(_PotatoData_buf[int(in_POSITION0.z) + (slot >> 2)][slot & 3]);
    params = _Params[image];
#if !BLEND
    cells = int(_Slots[image].x);
#endif
    vec4 a = _PotatoData_buf[first], b = _PotatoData_buf[first + 1];
    vec4 c = _PotatoData_buf[first + 2], d = _PotatoData_buf[first + 3];
    // Mirroring reverses the winding. Exchange B and D together with their UVs.
    vec2 u = b.xy - a.xy, v = c.xy - a.xy;
    bool mirrored = u.x * v.y - u.y * v.x > 0.0;
    if (mirrored && (corner & 1) != 0) corner = 4 - corner;
    vec3 p = _PotatoData_buf[first + corner].xyz;
    vec4 world = p.yyyy * hlslcc_mtx4x4unity_ObjectToWorld[1];
    world = hlslcc_mtx4x4unity_ObjectToWorld[0] * p.xxxx + world;
    world = hlslcc_mtx4x4unity_ObjectToWorld[2] * p.zzzz + world;
    world = world + hlslcc_mtx4x4unity_ObjectToWorld[3];
    vec4 clip = world.yyyy * hlslcc_mtx4x4unity_MatrixVP[1];
    clip = hlslcc_mtx4x4unity_MatrixVP[0] * world.xxxx + clip;
    clip = hlslcc_mtx4x4unity_MatrixVP[2] * world.zzzz + clip;
    clip = hlslcc_mtx4x4unity_MatrixVP[3] * world.wwww + clip;
    gl_Position = clip;
    if (_Depth != 0.0) gl_Position.z = clip.w - 2.0 * in_POSITION0.w * clip.w;
    vec4 color = vec4(b.w, c.w, d.w, a.w);
    vec2 uv = mirrored ? in_TEXCOORD0.zw : in_TEXCOORD0.xy;
#if MODERN
    // The stock fragment multiplies tint alpha and opacity separately.
    tint = color;
    opacity = _PotatoData_buf[int(in_POSITION0.y) + (slot >> 2)][slot & 3];
    vs_TEXCOORD0 = uv;
#else
    vs_COLOR0 = color;
#if BLEND
    vs_TEXCOORD0 = uv;
    vec3 screen = clip.xyw * vec3(0.5, 0.5, 0.5);
    vs_TEXCOORD1.zw = clip.zw;
    vs_TEXCOORD1.xy = screen.zz + screen.xy;
#else
    vs_TEXCOORD0 = uv * params.xy;
#endif
#endif
}
#endif
#endif
#ifdef FRAGMENT
#version 150
#extension GL_ARB_explicit_attrib_location : require
#define MODERN 0
#define BLEND 0
#define SCAN 0
#if SCAN
// One pixel per cell of a 64x64 grid. Alpha 1 means that all texels of the cell and their neighbours are opaque.
// Red 1 means that they are all transparent, also when the image repeats.
uniform sampler2D _MainTex;
layout(location = 0) out vec4 SV_Target0;
void main() {
    ivec2 size = textureSize(_MainTex, 0), cell = ivec2(gl_FragCoord.xy);
    ivec2 low = cell * size / 64 - 1, high = ((cell + 1) * size + 63) / 64;
    SV_Target0 = vec4(0.0);
    float least = low.x >= 0 && low.y >= 0 && high.x < size.x && high.y < size.y ? 1.0 : 0.0, most = 0.0;
    for (int y = low.y; y <= high.y; y++)
        for (int x = low.x; x <= high.x; x++) {
            float alpha = texelFetch(_MainTex, (ivec2(x, y) + size) % size, 0).w;
            least = min(least, alpha);
            most = max(most, alpha);
            if (least < 1.0 && most > 0.0) return;
        }
    SV_Target0 = vec4(most == 0.0 ? 1.0 : 0.0, 0.0, 0.0, least == 1.0 ? 1.0 : 0.0);
}
#else
uniform sampler2D _MainTex, _Tex1, _Tex2, _Tex3, _Tex4, _Tex5, _Tex6, _Tex7;
in vec2 vs_TEXCOORD0;
flat in int image;
flat in vec4 params;
layout(location = 0) out vec4 SV_Target0;
// image is flat, so a 2x2 pixel quad never mixes branches and implicit derivatives stay valid.
// textureGrad selects other mip and anisotropy levels than the stock shader.
vec4 pick(vec2 uv) {
    switch (image) {
        case 0: return texture(_MainTex, uv);
        case 1: return texture(_Tex1, uv);
        case 2: return texture(_Tex2, uv);
        case 3: return texture(_Tex3, uv);
        case 4: return texture(_Tex4, uv);
        case 5: return texture(_Tex5, uv);
        case 6: return texture(_Tex6, uv);
        default: return texture(_Tex7, uv);
    }
}
#if !BLEND
uniform sampler2D _Cells;
flat in int cells;
// True where the sample can only be transparent. The large image is then not read, which costs most of the pixel.
bool empty(vec2 uv, vec2 tile) {
    if (cells == 0) return false;
    ivec2 cell = ivec2(floor(uv * 64.0));
    // Without tiling, a coordinate that rounds past the edge still reads the last texel.
    cell = ivec2(tile.x == 1.0 ? clamp(cell.x, 0, 63) : cell.x & 63, tile.y == 1.0 ? clamp(cell.y, 0, 63) : cell.y & 63);
    return texelFetch(_Cells, ivec2((cells - 1) * 64 + cell.x, cell.y), 0).x > 0.5;
}
#endif
#if MODERN
flat in vec4 tint;
flat in float opacity;
void main() {
    vec2 uv = fract(vs_TEXCOORD0.xy * params.xy);
    if (empty(uv, vec2(1.0))) {
        discard;
        return;
    }
    vec4 color = pick(uv);
    float alpha = color.w * tint.w;
    SV_Target0.xyz = color.xyz * tint.xyz;
    SV_Target0.w = alpha * opacity;
}
#else
in vec4 vs_COLOR0;
#if BLEND
uniform sampler2D _GrabTexture;
in vec4 vs_TEXCOORD1;
// The stock formula of one DecorationBlendMode. s is the untinted texel, b the screen behind the depth.
// Each mode is its own program, as in the donor. One program that selects the mode rounds Screen differently.
vec3 blend(vec3 s, vec3 b) {
    vec3 one = vec3(1.0, 1.0, 1.0), t = vs_COLOR0.xyz;
#if BLEND == 1
    b = (-b) + one;
    s = (-s) * t + one;
    return (-b) * s + one;
#elif BLEND == 2
    return s * t + b;
#elif BLEND == 3
    vec3 high = (-b) + one;
    high = high + high;
    high = (-high) * ((-s) * t + one) + one;
    vec3 low = b * (s * t);
    low = low + low;
    return mix(low, high, lessThan(vec3(0.5, 0.5, 0.5), b));
#elif BLEND == 4
    vec3 inverse = (-b) + one, screen = (-inverse) * ((-s) * t + one) + one;
    return (b * inverse) * (s * t) + screen * b;
#elif BLEND == 5
    return abs((-s) * t + b);
#else
    return b * (s * t);
#endif
}
#endif
void main() {
    vec2 uv = vs_TEXCOORD0.xy;
#if !BLEND
    if (empty(uv, params.xy)) {
        discard;
        return;
    }
#endif
    if (params.z != 0.0) {
        uv = uv * params.zw;
        uv = floor(uv);
        uv = uv + vec2(0.5, 0.5);
        uv = uv / params.zw;
    }
    vec4 color = pick(uv);
#if BLEND
    vec4 behind = texture(_GrabTexture, vs_TEXCOORD1.xy / vs_TEXCOORD1.ww);
    color = vec4(blend(color.xyz, behind.xyz), color.w * vs_COLOR0.w);
#else
    color = color * vs_COLOR0;
#endif
    SV_Target0.xyz = color.www * color.xyz;
    SV_Target0.w = color.w;
}
#endif
#endif
#endif
