// Unity GLCore, transparent, premultiplied, Cull Off, ZWrite Off.
// UV2.xy must stay local: the tile and Perlin samplers have different transforms.
// UV2.zw and UV0.z are flat so the GPU rounds each fragment exactly as a uniform.
#ifdef VERTEX
#version 150
uniform vec4 hlslcc_mtx4x4unity_ObjectToWorld[4], hlslcc_mtx4x4unity_MatrixVP[4];
in vec4 in_POSITION0, in_COLOR0, in_TEXCOORD0, in_TEXCOORD1;
out vec2 edge, local;
flat out vec3 offset;
flat out vec4 tint;
flat out int slot;
void main() {
    vec4 p = mat4(hlslcc_mtx4x4unity_ObjectToWorld[0], hlslcc_mtx4x4unity_ObjectToWorld[1],
                  hlslcc_mtx4x4unity_ObjectToWorld[2], hlslcc_mtx4x4unity_ObjectToWorld[3]) * in_POSITION0;
    gl_Position = mat4(hlslcc_mtx4x4unity_MatrixVP[0], hlslcc_mtx4x4unity_MatrixVP[1],
                       hlslcc_mtx4x4unity_MatrixVP[2], hlslcc_mtx4x4unity_MatrixVP[3]) * p;
    edge = in_TEXCOORD0.xy;
    local = in_TEXCOORD1.xy;
    offset = vec3(in_TEXCOORD1.zw, in_TEXCOORD0.z);
    slot = int(in_TEXCOORD0.w);
    tint = in_COLOR0;
}
#endif
#ifdef FRAGMENT
#version 150
uniform sampler2D _MainTex, _TileTex, _PerlinTex, _IconTex;
uniform vec4 _TileTex_ST, _Tint, _ShadowColor, _IconColor, _CommentColor, _Color;
uniform float _Alpha, _TileScale, _TextureRatio, _PerlinScale, _PerlinStrength, _ShadowTune, _Inset;
uniform float _IconAngle, _IconScale;
uniform int _Active, _AbsoluteInset, _Sprite, _IconFlipped;
in vec2 edge, local;
flat in vec3 offset;
flat in vec4 tint;
flat in int slot;
out vec4 SV_Target0;
void main() {
    // The three vectors hold hit bits for up to 256 bodies and two boundary lights
    // in 24-bit words (exact integers even on drivers that flush denormals).
    if (slot < 0) {
        int id = -1 - slot;
        int word = id / 24;
        vec4 bits = word < 4 ? _IconColor : word < 8 ? _CommentColor : _Color;
        if ((int(bits[word % 4]) & (1 << (id % 24))) == 0) discard;
        vec4 light = texture(_IconTex, edge) * tint;
        SV_Target0 = vec4(light.rgb * light.a, light.a);
        return;
    }
    vec4 paint = _IconFlipped != 0 && slot >= _IconAngle && slot <= _IconScale ? _IconColor : tint;
    if (edge.y > 1.0) {
        float falloff = pow(2.0 - edge.y, 1.3);
        SV_Target0 = falloff * vec4(paint.rgb * _ShadowColor.rgb, 1.0)
                     * _ShadowColor.a * _Alpha * float(_Active) * paint.a;
        return;
    }
    vec2 origin = _Sprite != 0 ? vec2(.5) : _TileTex_ST.zw + offset.xy;
    float angle = _Sprite != 0 ? 0.0 : offset.z * 3.14152908;
    float c = cos(angle), s = sin(angle);
    vec2 uv = origin + vec2(c * local.x - s * local.y, c * local.y + s * local.x)
                       / (_Sprite != 0 ? 1.0 : _TileScale);
    uv.y *= _TextureRatio;
    vec4 border = _AbsoluteInset != 0 || _Inset < edge.y ? texture(_MainTex, edge) * _Tint : vec4(1);
    float n = texture(_PerlinTex, origin + local / _PerlinScale).r * _PerlinStrength;
    border.rgb = min(border.rgb * _ShadowTune + n*n*n, vec3(1));
    vec4 tile = texture(_TileTex, uv) * paint * border;
    float alpha = tile.a * float(_Active) * (paint.a * _Alpha);
    SV_Target0 = vec4(tile.rgb * alpha, alpha);
}
#endif
