// Direct3D 11 and Metal port of DecoQuad.glsl. Keep the two files in step.
// DecoLegacy.shader and DecoModern.shader set MODERN and BLEND and include this file.
// The game allocates the buffer with a 4-byte stride, which Direct3D 11 must match.
#include "UnityCG.cginc"
struct Varyings {
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation int image : TEXCOORD1;
    nointerpolation float4 params : TEXCOORD2;
#if MODERN
    nointerpolation float4 tint : TEXCOORD3;
    nointerpolation float opacity : TEXCOORD4;
#else
    float4 color : COLOR0;
#endif
#if BLEND
    float4 screen : TEXCOORD3;
#else
    nointerpolation int cells : TEXCOORD5;
#endif
};
float4 _Params[8];
// Not zero while occluders are in the depth buffer. The w of a position is then the depth of its page.
float _Depth;
#if !BLEND
// Per texture: its column in _Cells, from 1. 0 when the empty parts are not known.
float4 _Slots[8];
#endif
StructuredBuffer<float> _PotatoData;
struct Attributes {
    float4 position : POSITION0;
    float4 uv : TEXCOORD0;
};
float4 Read(int row) {
    int i = row * 4;
    return float4(_PotatoData[i], _PotatoData[i + 1], _PotatoData[i + 2], _PotatoData[i + 3]);
}
Varyings vert(Attributes v) {
    int id = int(v.position.x), slot = id >> 2, corner = id & 3, first = slot * 4;
    Varyings o;
    o.image = int(_PotatoData[int(v.position.z) * 4 + slot]);
    o.params = _Params[o.image];
#if !BLEND
    o.cells = int(_Slots[o.image].x);
#endif
    float4 a = Read(first), b = Read(first + 1), c = Read(first + 2), d = Read(first + 3);
    // Mirroring reverses the winding. Exchange B and D together with their UVs.
    float2 s = b.xy - a.xy, t = c.xy - a.xy;
    bool mirrored = s.x * t.y - s.y * t.x > 0.0;
    if (mirrored && (corner & 1) != 0) corner = 4 - corner;
    float3 p = corner == 0 ? a.xyz : corner == 1 ? b.xyz : corner == 2 ? c.xyz : d.xyz;
    o.position = mul(unity_MatrixVP, mul(unity_ObjectToWorld, float4(p, 1.0)));
    if (_Depth != 0.0)
#if UNITY_REVERSED_Z
        o.position.z = v.position.w * o.position.w;
#else
        o.position.z = o.position.w - 2.0 * v.position.w * o.position.w;
#endif
    float4 color = float4(b.w, c.w, d.w, a.w);
    float2 uv = mirrored ? v.uv.zw : v.uv.xy;
#if MODERN
    o.tint = color;
    o.opacity = _PotatoData[int(v.position.y) * 4 + slot];
    o.uv = uv;
#else
    o.color = color;
#if BLEND
    // Blended rows never tile. ComputeGrabScreenPos also handles the upside-down screens of Direct3D and Metal.
    o.uv = uv;
    o.screen = ComputeGrabScreenPos(o.position);
#else
    o.uv = uv * o.params.xy;
#endif
#endif
    return o;
}
Texture2D _MainTex, _Tex1, _Tex2, _Tex3;
Texture2D _Tex4, _Tex5, _Tex6, _Tex7;
SamplerState sampler_MainTex, sampler_Tex1, sampler_Tex2, sampler_Tex3;
SamplerState sampler_Tex4, sampler_Tex5, sampler_Tex6, sampler_Tex7;
float4 Pick(int image, float2 uv) {
    float4 color;
    // forcecase keeps one sample per pixel. Without it the compiler may sample all 8 textures.
    [forcecase] switch (image) {
        case 0: color = _MainTex.Sample(sampler_MainTex, uv); break;
        case 1: color = _Tex1.Sample(sampler_Tex1, uv); break;
        case 2: color = _Tex2.Sample(sampler_Tex2, uv); break;
        case 3: color = _Tex3.Sample(sampler_Tex3, uv); break;
        case 4: color = _Tex4.Sample(sampler_Tex4, uv); break;
        case 5: color = _Tex5.Sample(sampler_Tex5, uv); break;
        case 6: color = _Tex6.Sample(sampler_Tex6, uv); break;
        default: color = _Tex7.Sample(sampler_Tex7, uv); break;
    }
    return color;
}
#if BLEND
Texture2D _GrabTexture;
SamplerState sampler_GrabTexture;
// The stock formula of one DecorationBlendMode. s is the untinted texel, t the tint and b the screen behind the depth.
float3 Blend(float3 s, float3 t, float3 b) {
#if BLEND == 1
    return 1.0 - (1.0 - b) * (1.0 - s * t);
#elif BLEND == 2
    return s * t + b;
#elif BLEND == 3
    float3 high = 1.0 - b;
    high = 1.0 - (high + high) * (1.0 - s * t);
    float3 low = b * (s * t);
    low = low + low;
    return b > 0.5 ? high : low;
#elif BLEND == 4
    float3 inverse = 1.0 - b, screen = 1.0 - inverse * (1.0 - s * t);
    return (b * inverse) * (s * t) + screen * b;
#elif BLEND == 5
    return abs(b - s * t);
#else
    return b * (s * t);
#endif
}
#endif
#if !BLEND
Texture2D _Cells;
// True where the sample can only be transparent. The large image is then not read, which costs most of the pixel.
bool Empty(int cells, float2 uv, float2 tile) {
    if (cells == 0) return false;
    int2 cell = int2(floor(uv * 64.0));
    // Without tiling, a coordinate that rounds past the edge still reads the last texel.
    cell = int2(tile.x == 1.0 ? clamp(cell.x, 0, 63) : cell.x & 63, tile.y == 1.0 ? clamp(cell.y, 0, 63) : cell.y & 63);
    return _Cells.Load(int3((cells - 1) * 64 + cell.x, cell.y, 0)).x > 0.5;
}
#endif
float4 frag(Varyings i) : SV_Target0 {
#if MODERN
    float2 uv = frac(i.uv * i.params.xy);
    [branch] if (Empty(i.cells, uv, 1.0)) {
        discard;
        return 0.0;
    }
    float4 color = Pick(i.image, uv);
    float alpha = color.w * i.tint.w;
    return float4(color.xyz * i.tint.xyz, alpha * i.opacity);
#else
    float2 uv = i.uv;
#if !BLEND
    [branch] if (Empty(i.cells, uv, i.params.xy)) {
        discard;
        return 0.0;
    }
#endif
    if (i.params.z != 0.0) {
        uv = uv * i.params.zw;
        uv = floor(uv);
        uv = uv + 0.5;
        uv = uv / i.params.zw;
    }
    float4 color = Pick(i.image, uv);
#if BLEND
    float4 behind = _GrabTexture.Sample(sampler_GrabTexture, i.screen.xy / i.screen.ww);
    color = float4(Blend(color.xyz, i.color.xyz, behind.xyz), color.w * i.color.w);
#else
    color = color * i.color;
#endif
    return float4(color.www * color.xyz, color.w);
#endif
}
